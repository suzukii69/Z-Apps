using System.Windows;
using SyncSamurai.App.Infrastructure;

namespace SyncSamurai.App.Views;

/// <summary>Explains why XRP needs its memo, and copies the address and the memo one at a time.</summary>
public partial class XrpMemoWindow : Window
{
    private readonly DonationAddress _coin;

    private XrpMemoWindow(DonationAddress coin)
    {
        _coin = coin;
        InitializeComponent();
        AddressBox.Text = coin.Address;
        MemoBox.Text = coin.Memo;
    }

    public static void Show(Window owner, DonationAddress coin) =>
        new XrpMemoWindow(coin) { Owner = owner }.ShowDialog();

    private void CopyAddress_Click(object sender, RoutedEventArgs e)
    {
        ClickSound.Play();
        if (!DonationWindow.CopyText(this, _coin.Address)) return;
        ThemedBox.Show(this,
            $"The XRP address was copied:\n\n{_coin.Address}\n\n" +
            "You can now paste it into your favorite cryptocurrency wallet or trading app.\n\n" +
            $"Don't forget the memo: {_coin.Memo}  (use \"Copy memo\" next).",
            "Address copied", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void CopyMemo_Click(object sender, RoutedEventArgs e)
    {
        ClickSound.Play();
        if (!DonationWindow.CopyText(this, _coin.Memo!)) return;
        ThemedBox.Show(this,
            $"The XRP memo was copied:\n\n{_coin.Memo}\n\n" +
            "Paste it into your wallet's Memo or Destination Tag field. Without it, the donation may not arrive.",
            "Memo copied", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
