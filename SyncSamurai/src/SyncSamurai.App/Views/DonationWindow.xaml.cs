using System.Windows;
using SyncSamurai.App.Infrastructure;

namespace SyncSamurai.App.Views;

/// <summary>The list of donation addresses. Each one can be copied; nothing here can change them.</summary>
public partial class DonationWindow : Window
{
    /// <summary>Raised whenever the donation screen is opened (the main window then stops the button's glow).</summary>
    public static event Action? Opened;

    private DonationWindow()
    {
        InitializeComponent();
        DonationText.Text = Donations.DonationText;
        Coins.ItemsSource = Donations.All;
        if (Donations.All.Count == 0) NoCoins.Visibility = Visibility.Visible;
    }

    public static void Show(Window? owner)
    {
        var w = new DonationWindow();
        owner ??= Application.Current.MainWindow;
        if (owner is { IsVisible: true }) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Opened?.Invoke();
        w.ShowDialog();
    }

    private void Coin_Click(object sender, RoutedEventArgs e)
    {
        ClickSound.Play();
        if ((sender as FrameworkElement)?.Tag is not DonationAddress coin) return;
        if (coin.Memo is not null)
        {
            XrpMemoWindow.Show(this, coin); // explains the memo and copies address and memo separately
            return;
        }
        if (!CopyText(this, coin.Address)) return;
        ThemedBox.Show(this,
            $"The {coin.Coin} address was copied:\n\n{coin.Address}\n\n" +
            "You can now paste it into your favorite cryptocurrency wallet or trading app.",
            "Address copied", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>Puts text on the clipboard; another program can briefly hold it, so try a few times.</summary>
    internal static bool CopyText(Window owner, string text)
    {
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetDataObject(text, true); return true; }
            catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(60); }
        }
        ThemedBox.Show(owner, "The clipboard is busy in another program. Please try again.", "Copy",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }
}
