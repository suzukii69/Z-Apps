using System.Windows;
using System.Windows.Controls;

namespace SyncSamurai.App.Views;

/// <summary>The warning when the user closes the window: stay in the system tray, or close SyncSamurai completely.</summary>
public sealed class CloseChoiceWindow : Window
{
    public enum Choice { Cancel, Tray, Exit }

    private Choice _choice = Choice.Cancel;
    private readonly CheckBox _dontAsk = new() { Margin = new Thickness(0, 14, 0, 0) };

    private CloseChoiceWindow(bool firstTime, bool trayPreferred, bool serviceActive)
    {
        Title = "Close SyncSamurai Pro?";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 15, FontWeight = FontWeights.SemiBold,
            Text = firstTime ? "Should closing the window keep SyncSamurai Pro running in the Windows system tray?"
                             : "Keep SyncSamurai Pro running in the system tray, or close it completely?",
        });
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
            Text = "In the tray, automatic jobs and device backups carry on, and the samurai icon brings the window back.\n\n" +
                   (serviceActive ? "Closing completely ends this program; the background service keeps running your automatic jobs."
                                  : "Closing completely stops automatic jobs and device backups until you open SyncSamurai Pro again."),
        });
        if (firstTime)
            panel.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0),
                Text = "Your choice is remembered. You can change it any time in Settings → Close Button Behavior.",
            });
        else
        {
            _dontAsk.Content = "Don't ask me again (you can change this in Settings → Close Button Behavior)";
            panel.Children.Add(_dontAsk);
        }

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, -8) };
        Button Add(string text, Choice choice, bool primary)
        {
            var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 8), MinWidth = 90, IsDefault = primary, IsCancel = choice == Choice.Cancel };
            b.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SoftButton");
            b.Click += (_, _) => { _choice = choice; Close(); };
            buttons.Children.Add(b);
            return b;
        }
        var tray = Add("Keep running in the tray", Choice.Tray, trayPreferred || firstTime);
        var exit = Add("Close completely", Choice.Exit, !trayPreferred && !firstTime);
        Add("Cancel", Choice.Cancel, false);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => (exit.IsDefault ? exit : tray).Focus();
    }

    public static (Choice Choice, bool DontAsk) Ask(Window owner, bool firstTime, bool trayPreferred, bool serviceActive)
    {
        var w = new CloseChoiceWindow(firstTime, trayPreferred, serviceActive);
        if (owner.IsVisible) w.Owner = owner;
        w.ShowDialog();
        return (w._choice, w._dontAsk.IsChecked == true);
    }
}
