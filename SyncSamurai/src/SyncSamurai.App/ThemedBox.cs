using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SyncSamurai.App;

/// <summary>
/// Drop-in replacement for <see cref="MessageBox"/> that wears the app's own colours (dark or light, like the rest of
/// SyncSamurai) instead of Windows' black-on-off-white box. Same overloads, same results.
/// </summary>
public static class ThemedBox
{
    public static MessageBoxResult Show(string text) => Show(null, text, "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
    public static MessageBoxResult Show(string text, string caption) => Show(null, text, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
    public static MessageBoxResult Show(string text, string caption, MessageBoxButton b) => Show(null, text, caption, b, MessageBoxImage.None, MessageBoxResult.None);
    public static MessageBoxResult Show(string text, string caption, MessageBoxButton b, MessageBoxImage i) => Show(null, text, caption, b, i, MessageBoxResult.None);
    public static MessageBoxResult Show(string text, string caption, MessageBoxButton b, MessageBoxImage i, MessageBoxResult d) => Show(null, text, caption, b, i, d);
    public static MessageBoxResult Show(Window? owner, string text) => Show(owner, text, "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
    public static MessageBoxResult Show(Window? owner, string text, string caption) => Show(owner, text, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
    public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton b) => Show(owner, text, caption, b, MessageBoxImage.None, MessageBoxResult.None);
    public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton b, MessageBoxImage i) => Show(owner, text, caption, b, i, MessageBoxResult.None);

    public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
    {
        try { return Build(owner, text, caption, buttons, image, defaultResult); }
        catch { return MessageBox.Show(text, caption, buttons, image, defaultResult); }   // never lose a message
    }

    private static MessageBoxResult Build(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
    {
        if (owner is null || !owner.IsVisible)
        {
            var main = Application.Current?.MainWindow;
            owner = main is { IsVisible: true } ? main : null;
        }
        var result = MessageBoxResult.None;
        var win = new Window
        {
            Title = string.IsNullOrWhiteSpace(caption) ? "SyncSamurai Pro" : caption,
            SizeToContent = SizeToContent.WidthAndHeight,
            MaxWidth = 560, MinWidth = 340,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = owner is null,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Topmost = owner is null,
        };
        if (owner is not null) win.Owner = owner;
        win.SetResourceReference(Control.BackgroundProperty, "WindowBg");
        win.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        win.SetResourceReference(Window.IconProperty, "AppIcon");

        var root = new DockPanel();
        var body = new Grid { Margin = new Thickness(22, 20, 22, 18) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        (string glyph, string brush) = image switch
        {
            MessageBoxImage.Error => ("", "ConflictBrush"),
            MessageBoxImage.Warning => ("", "ConflictBrush"),
            MessageBoxImage.Question => ("", "InfoBlue"),
            MessageBoxImage.Information => ("", "InfoBlue"),
            _ => ("", "TextPrimary"),
        };
        if (glyph.Length > 0)
        {
            var icon = new TextBlock { Text = glyph, FontSize = 28, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top };
            if (Application.Current?.TryFindResource("IconFont") is System.Windows.Media.FontFamily ff) icon.FontFamily = ff;
            icon.SetResourceReference(TextBlock.ForegroundProperty, brush);
            body.Children.Add(icon);
        }
        var msg = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(msg, 1);
        body.Children.Add(msg);

        var list = Offered(buttons);
        var def = list.Contains(defaultResult) ? defaultResult : list[0];
        MessageBoxResult cancel = list.Contains(MessageBoxResult.Cancel) ? MessageBoxResult.Cancel
                                 : list.Contains(MessageBoxResult.No) ? MessageBoxResult.No : MessageBoxResult.OK;
        var bar = ButtonBar(list, def, cancel, r => { result = r; win.Close(); }, out Button? defButton);
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(body);
        win.Content = root;
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) { result = cancel; win.Close(); } };
        win.Loaded += (_, _) => defButton?.Focus();
        win.Closing += (_, _) => { if (result == MessageBoxResult.None) result = cancel; };
        win.ShowDialog();
        return result;
    }

    private static MessageBoxResult[] Offered(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.OK => new[] { MessageBoxResult.OK },
        MessageBoxButton.OKCancel => new[] { MessageBoxResult.OK, MessageBoxResult.Cancel },
        MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
        _ => new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel },
    };

    private static Border ButtonBar(MessageBoxResult[] list, MessageBoxResult def, MessageBoxResult cancel,
        Action<MessageBoxResult> chosen, out Button? defButton)
    {
        var bar = new Border { Padding = new Thickness(16, 10, 16, 10), BorderThickness = new Thickness(0, 1, 0, 0) };
        bar.SetResourceReference(Border.BackgroundProperty, "PanelBg");
        bar.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        bar.Child = row;
        defButton = null;
        foreach (var r in list)
        {
            var b = new Button { Content = r == MessageBoxResult.OK ? "OK" : r.ToString(), MinWidth = 88, Margin = new Thickness(8, 0, 0, 0), IsDefault = r == def, IsCancel = r == cancel };
            b.SetResourceReference(FrameworkElement.StyleProperty, r == def ? "PrimaryButton" : "SoftButton");
            b.Click += (_, _) => chosen(r);
            row.Children.Add(b);
            if (r == def) defButton = b;
        }
        return bar;
    }
}
