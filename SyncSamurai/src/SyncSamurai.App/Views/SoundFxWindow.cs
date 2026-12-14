using System.IO;
using System.Windows;
using System.Windows.Controls;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.ViewModels;

namespace SyncSamurai.App.Views;

/// <summary>Settings → Sound FX: on/off, and which sound plays when a job finishes well or goes wrong.</summary>
public sealed class SoundFxWindow : Window
{
    private sealed record Choice(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private const string None = "";
    private const string Own = "*own*";

    private readonly MainViewModel _vm;
    private readonly CheckBox _enabled = new() { Content = "Play sound effects", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) };
    private readonly ComboBox _success = new() { MinWidth = 330 };
    private readonly ComboBox _error = new() { MinWidth = 330 };
    private static bool _filling;

    private SoundFxWindow(MainViewModel vm)
    {
        _vm = vm;
        Title = "Sound FX";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = "Sound FX", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10)
        });
        _enabled.IsChecked = vm.SoundsEnabled;
        panel.Children.Add(_enabled);

        panel.Children.Add(Row("When a job finishes successfully", _success, vm.Settings.SuccessSound, s => vm.Settings.SuccessSound = s));
        panel.Children.Add(Row("When a job fails or has errors", _error, vm.Settings.ErrorSound, s => vm.Settings.ErrorSound = s));

        var hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            Text = "Sounds play after a job that changed something, and when one fails; runs where nothing needed doing stay quiet. " +
                   "The little speaker in the bottom-right corner of the main window switches all sound effects on or off. " +
                   "Pick \"My own sound file…\" to use any .mp3 or .wav of yours."
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        panel.Children.Add(hint);

        var close = new Button { Content = "Done", MinWidth = 90, IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        close.SetResourceReference(StyleProperty, "PrimaryButton");
        close.Click += (_, _) => Close();
        panel.Children.Add(close);
        Content = panel;

        _enabled.Click += (_, _) => { _vm.SoundsEnabled = _enabled.IsChecked == true; };
        Closed += (_, _) => { SoundFx.Stop(); _vm.SaveSounds(); };
    }

    private FrameworkElement Row(string label, ComboBox box, string current, Action<string> store)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition());

        var caption = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
        Grid.SetColumnSpan(caption, 3);
        grid.Children.Add(caption);

        Fill(box, current);
        Grid.SetRow(box, 1); Grid.SetColumnSpan(box, 2);
        box.Margin = new Thickness(0, 0, 8, 0);
        grid.Children.Add(box);

        var play = new Button { Content = "▶  Play", MinWidth = 80 };
        play.SetResourceReference(StyleProperty, "SoftButton");
        Grid.SetRow(play, 1); Grid.SetColumn(play, 2);
        play.Click += (_, _) => SoundFx.Play(Selected(box));
        grid.Children.Add(play);

        box.SelectionChanged += (_, _) =>
        {
            if (_filling || box.SelectedItem is not Choice c) return;
            if (c.Key == Own)
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Choose a sound", Filter = "Sound files (*.mp3;*.wav;*.wma;*.m4a)|*.mp3;*.wav;*.wma;*.m4a|All files (*.*)|*.*",
                };
                if (dlg.ShowDialog(this) == true) { Fill(box, dlg.FileName); store(dlg.FileName); SoundFx.Play(dlg.FileName); }
                else Fill(box, Selected(box) ?? "");
                return;
            }
            store(c.Key);
            if (c.Key != None) SoundFx.Play(c.Key);
        };
        return grid;
    }

    private static string? Selected(ComboBox box) => box.SelectedItem is Choice { Key: not Own } c ? c.Key : null;

    /// <summary>Fills the list (none, the shipped sounds by group, the user's own file) and selects <paramref name="current"/>.</summary>
    private static void Fill(ComboBox box, string current)
    {
        var items = new List<Choice> { new(None, "(no sound)") };
        foreach (var (key, name, group) in SoundFx.Library()) items.Add(new Choice(key, $"{group}:  {name}"));
        bool custom = Path.IsPathFullyQualified(current);
        if (custom) items.Add(new Choice(current, "My file:  " + Path.GetFileName(current)));
        items.Add(new Choice(Own, "My own sound file…"));
        _filling = true;
        try
        {
            box.ItemsSource = items;
            box.SelectedItem = items.FirstOrDefault(i => i.Key.Equals(current, StringComparison.OrdinalIgnoreCase)) ?? items[0];
        }
        finally { _filling = false; }
    }

    public static void Show(Window? owner, MainViewModel vm)
    {
        var w = new SoundFxWindow(vm);
        if (owner is { IsVisible: true }) w.Owner = owner;
        w.ShowDialog();
    }
}
