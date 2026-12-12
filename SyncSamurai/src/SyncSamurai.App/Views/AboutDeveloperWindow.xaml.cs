using System.Windows;
using SyncSamurai.App.Infrastructure;

namespace SyncSamurai.App.Views;

/// <summary>"About the Developer": who made the app, plus the "Buy Me A Coffee/Donations?" section.</summary>
public partial class AboutDeveloperWindow : Window
{
    private AboutDeveloperWindow()
    {
        InitializeComponent();
        VersionText.Text = $"Version {SyncSamurai.Protocol.AppVersion.Text}";
        AboutText.Text = Donations.AboutText;
        DonationText.Text = Donations.DonationText;
    }

    public static void Show(Window? owner)
    {
        var w = new AboutDeveloperWindow();
        owner ??= Application.Current.MainWindow;
        if (owner is { IsVisible: true }) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
    }

    private void Coffee_Click(object sender, RoutedEventArgs e)
    {
        DonationSection.IsExpanded = !DonationSection.IsExpanded; // Section_Toggled plays the click
        if (DonationSection.IsExpanded) DonationSection.BringIntoView();
    }

    private void Section_Toggled(object sender, RoutedEventArgs e) => ClickSound.Play();

    private void ChooseCoin_Click(object sender, RoutedEventArgs e)
    {
        ClickSound.Play();
        DonationWindow.Show(this);
    }
}
