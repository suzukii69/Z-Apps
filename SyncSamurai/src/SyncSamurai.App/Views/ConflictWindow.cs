using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SyncSamurai.App.Views;

/// <summary>
/// Shown when a job is asked to run while another is using one of its folders: a flashing warning, what is in the way,
/// and what to do about the job that can't run.
/// </summary>
public sealed class ConflictWindow : Window
{
    public enum Choice { Cancel, WhenFree, Later, StopOther }

    private Choice _choice = Choice.Cancel;
    private DateTime _when;
    private readonly TextBox _date = new() { Width = 110, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBox _time = new() { Width = 60 };

    private ConflictWindow(string job, string other, string folder, string role, bool canStopOther)
    {
        Title = "Folder already in use";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        // The warning stays amber with black text whatever the look, and pulses until the window is closed.
        var amber = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07));
        var banner = new Border { Background = amber, Padding = new Thickness(18, 14, 18, 14) };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new TextBlock { Text = "⚠", FontSize = 30, Foreground = Brushes.Black, Margin = new Thickness(0, -6, 14, 0) });
        head.Children.Add(new TextBlock
        {
            Text = $"'{job}' can't run right now", FontSize = 17, FontWeight = FontWeights.Bold, Foreground = Brushes.Black,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 500,
        });
        banner.Child = head;
        amber.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Color.FromRgb(0xFF, 0x8F, 0x00), TimeSpan.FromSeconds(0.45))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
        });

        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 18) };
        body.Children.Add(Text($"'{other}' is running and is using the same {role}:"));
        var path = Text(folder);
        path.FontWeight = FontWeights.SemiBold;
        body.Children.Add(path);
        body.Children.Add(Text("Two jobs working on one folder at the same time can damage files, so nothing has been changed by " +
                               $"'{job}'. What should happen to it?"));

        body.Children.Add(Option($"Run it when '{other}' has finished", "It starts by itself.", () => Done(Choice.WhenFree), primary: true));

        var later = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var soon = DateTime.Now.AddHours(1);
        _date.Text = soon.ToString("d", CultureInfo.CurrentCulture);
        _time.Text = soon.ToString("HH:mm", CultureInfo.InvariantCulture);
        var schedule = Button("Schedule it for", Schedule, primary: false);
        schedule.Margin = new Thickness(0, 0, 10, 0);
        later.Children.Add(schedule);
        later.Children.Add(_date);
        later.Children.Add(_time);
        body.Children.Add(later);
        var note = Text("Date and 24-hour time. If the other job is still running then, it starts right after it.");
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        note.FontSize = 11.5;
        body.Children.Add(note);

        if (canStopOther)
            body.Children.Add(Option($"Stop '{other}' and run this one instead", $"'{other}' keeps what it has copied so far.",
                () => Done(Choice.StopOther), primary: false));

        var cancel = Button($"Don't run '{job}'", () => Done(Choice.Cancel), primary: false);
        cancel.IsCancel = true;
        cancel.HorizontalAlignment = HorizontalAlignment.Right;
        cancel.Margin = new Thickness(0, 16, 0, 0);
        body.Children.Add(cancel);

        var root = new StackPanel();
        root.Children.Add(banner);
        root.Children.Add(body);
        Content = root;
        Loaded += (_, _) => System.Media.SystemSounds.Exclamation.Play();
    }

    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };

    private static Button Button(string text, Action act, bool primary)
    {
        var b = new Button { Content = text.Replace("_", "__"), MinWidth = 90, Padding = new Thickness(12, 5, 12, 5), IsDefault = primary };
        b.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SoftButton");
        b.Click += (_, _) => act();
        return b;
    }

    private static StackPanel Option(string text, string hint, Action act, bool primary)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var b = Button(text, act, primary);
        b.HorizontalAlignment = HorizontalAlignment.Left;
        sp.Children.Add(b);
        var h = Text(hint);
        h.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        h.FontSize = 11.5;
        h.Margin = new Thickness(0, 3, 0, 0);
        sp.Children.Add(h);
        return sp;
    }

    private void Schedule()
    {
        if (!DateTime.TryParse(_date.Text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var day) ||
            !TimeSpan.TryParse(_time.Text, CultureInfo.InvariantCulture, out var time) || time < TimeSpan.Zero || time.TotalHours >= 24 ||
            day.Date + time <= DateTime.Now)
        {
            ThemedBox.Show(this, "Type a date and a 24-hour time that are still to come, like 23:30.", "SyncSamurai Pro",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _when = day.Date + time;
        Done(Choice.Later);
    }

    private void Done(Choice choice)
    {
        _choice = choice;
        Close();
    }

    public static (Choice Choice, DateTime When) Ask(string job, string other, string folder, string role, bool canStopOther)
    {
        var w = new ConflictWindow(job, other, folder, role, canStopOther);
        var owner = Application.Current.MainWindow;
        if (owner is { IsVisible: true }) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
        return (w._choice, w._when);
    }
}
