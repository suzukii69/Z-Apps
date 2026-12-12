using System.Windows;
using System.Windows.Controls;

namespace SyncSamurai.App.Views;

/// <summary>Asks for a passphrase (twice when a new one is being chosen). Returns null if cancelled.</summary>
public sealed class PassphraseWindow : Window
{
    private readonly PasswordBox _one = new() { Padding = new Thickness(4, 3, 4, 3), Margin = new Thickness(0, 4, 0, 0) };
    private readonly PasswordBox _two = new() { Padding = new Thickness(4, 3, 4, 3), Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _problem = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Foreground = System.Windows.Media.Brushes.IndianRed };
    private readonly bool _confirm;
    private readonly int _minLength;

    private PassphraseWindow(string title, string text, bool confirm, int minLength)
    {
        _confirm = confirm;
        _minLength = minLength;
        Title = title;
        Width = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "Passphrase", Margin = new Thickness(0, 12, 0, 0) });
        panel.Children.Add(_one);
        if (confirm)
        {
            panel.Children.Add(new TextBlock { Text = "Type it again", Margin = new Thickness(0, 8, 0, 0) });
            panel.Children.Add(_two);
        }
        panel.Children.Add(_problem);
        var ok = new Button { Content = "OK", MinWidth = 90, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, IsCancel = true };
        ok.SetResourceReference(StyleProperty, "PrimaryButton");
        cancel.SetResourceReference(StyleProperty, "SoftButton");
        ok.Click += (_, _) => Accept();
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        row.Children.Add(ok);
        row.Children.Add(cancel);
        panel.Children.Add(row);
        Content = panel;
        Loaded += (_, _) => _one.Focus();
    }

    public string Passphrase => _one.Password;

    private void Accept()
    {
        if (_one.Password.Length < _minLength) { _problem.Text = $"Please use at least {_minLength} characters."; return; }
        if (_confirm && _one.Password != _two.Password) { _problem.Text = "The two passphrases don't match."; return; }
        DialogResult = true;
    }

    public static string? Ask(Window owner, string title, string text, bool confirm, int minLength)
    {
        var w = new PassphraseWindow(title, text, confirm, minLength) { Owner = owner };
        return w.ShowDialog() == true ? w.Passphrase : null;
    }
}
