using System.Windows;
using System.Windows.Controls;
using SyncSamurai.App.ViewModels;
using SyncSamurai.Core.Models;

namespace SyncSamurai.App.Views;

/// <summary>
/// Settings → Default filters: the template every new job starts from (file types and folders to include or leave out), like
/// GoodSync's Tools → Program Options → Filters. A job's own filters (Job Options → Filters) can be filled from it at any time.
/// </summary>
public sealed class DefaultFiltersWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly TextBox _include = Box(), _exclude = Box();
    private readonly CheckBox _empty = new() { Content = "Skip empty folders (don't create folders that hold no files)" };
    private readonly CheckBox _hidden = new() { Content = "Skip hidden files and folders" };
    private readonly CheckBox _goodSync = new() { Content = "Skip GoodSync's own folders (_gsdata_)" };
    private readonly CheckBox _system = new() { Content = "Skip system files and folders ($RECYCLE.BIN, System Volume Information)" };
    private readonly CheckBox _temp = new() { Content = "Skip temporary files (*.tmp, ~$ Office lock files, Thumbs.db)" };

    private static TextBox Box() => new()
    {
        AcceptsReturn = true, Height = 150, VerticalContentAlignment = VerticalAlignment.Top, FontFamily = new System.Windows.Media.FontFamily("Consolas"),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    private DefaultFiltersWindow(MainViewModel vm)
    {
        _vm = vm;
        Title = "Default filters";
        Width = 680;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var f = vm.Settings.DefaultFilters;
        _include.Text = string.Join(Environment.NewLine, f.Include);
        _exclude.Text = string.Join(Environment.NewLine, f.Exclude);
        _empty.IsChecked = f.ExcludeEmptyFolders; _hidden.IsChecked = f.ExcludeHidden;
        _system.IsChecked = f.ExcludeSystem; _temp.IsChecked = f.ExcludeTemp; _goodSync.IsChecked = f.ExcludeGoodSyncData;

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Default filters for new jobs", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
            Text = "Choose the file types and folders to include or leave out. Every NEW job starts with these filters, and in a job's Options → Filters " +
                   "\"Use the default filters\" copies them in. Jobs you already have are not changed.",
        };
        intro.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        panel.Children.Add(intro);

        var cols = new Grid();
        cols.ColumnDefinitions.Add(new ColumnDefinition());
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        cols.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel();
        left.Children.Add(Header("Exclude: leave these out (one per line)", _exclude));
        left.Children.Add(_exclude);
        var common = new Button { Content = "Add common clutter (.DS_Store, @eaDir, #recycle…)", Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 4, 10, 4) };
        common.SetResourceReference(StyleProperty, "SoftButton");
        common.Click += (_, _) => AddCommon();
        left.Children.Add(common);
        var right = new StackPanel();
        right.Children.Add(Header("Include only (empty = everything)", _include));
        right.Children.Add(_include);
        Grid.SetColumn(right, 2);
        cols.Children.Add(left); cols.Children.Add(right);
        panel.Children.Add(cols);

        var ex = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 10), FontSize = 11,
            Text = "Examples:  *.iso  (any .iso file)  ·  *.mp3  (include only music)  ·  cache/  (folders named cache)  ·  **/node_modules/  ·  " +
                   "Photos/2024/**  (from the job's top folder)  ·  /Temp/  (only the Temp folder at the top). A pattern ending in / means folders only. " +
                   "GoodSync lines work too: \"name *.tmp\" and \"path /Photos/Raw\".",
        };
        ex.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        panel.Children.Add(ex);
        foreach (var c in new[] { _system, _temp, _goodSync, _hidden, _empty }) { c.Margin = new Thickness(0, 0, 0, 4); panel.Children.Add(c); }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var save = new Button { Content = "Save", IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += (_, _) => Save();
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        cancel.SetResourceReference(StyleProperty, "SoftButton");
        buttons.Children.Add(save); buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
    }

    /// <summary>A heading with "Copy all" and "Paste" buttons, like GoodSync's filter lists.</summary>
    private static DockPanel Header(string text, TextBox box)
    {
        var dock = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        Button Small(string label, Action click)
        {
            var b = new Button { Content = label, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
            b.SetResourceReference(StyleProperty, "SoftButton");
            b.Click += (_, _) => click();
            DockPanel.SetDock(b, Dock.Right);
            return b;
        }
        dock.Children.Add(Small("Paste", () =>
        {
            string clip = "";
            try { clip = Clipboard.GetText(); } catch { }
            var lines = Lines(box.Text);
            foreach (var l in Lines(clip)) if (!lines.Contains(l, StringComparer.OrdinalIgnoreCase)) lines.Add(l);
            box.Text = string.Join(Environment.NewLine, lines);
        }));
        dock.Children.Add(Small("Copy all", () => { try { if (box.Text.Length > 0) Clipboard.SetText(box.Text); } catch { } }));
        dock.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return dock;
    }

    private static List<string> Lines(string text) =>
        text.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private void AddCommon()
    {
        var lines = Lines(_exclude.Text);
        foreach (var p in FilterOptions.CommonJunk)
            if (!lines.Contains(p, StringComparer.OrdinalIgnoreCase)) lines.Add(p);
        _exclude.Text = string.Join(Environment.NewLine, lines);
    }

    private void Save()
    {
        var wanted = new FilterOptions
        {
            Include = Lines(_include.Text), Exclude = Lines(_exclude.Text),
            ExcludeEmptyFolders = _empty.IsChecked == true, ExcludeHidden = _hidden.IsChecked == true,
            ExcludeSystem = _system.IsChecked == true, ExcludeTemp = _temp.IsChecked == true,
            ExcludeGoodSyncData = _goodSync.IsChecked == true,
        };
        if (!ReplaceDefaultFilters.With(this, _vm, wanted)) return;
        DialogResult = true;
    }

    public static void Show(Window owner, MainViewModel vm) =>
        new DefaultFiltersWindow(vm) { Owner = owner }.ShowDialog();
}
