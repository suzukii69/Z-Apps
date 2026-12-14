using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using SyncSamurai.App.ViewModels;
using SyncSamurai.Core;
using SyncSamurai.Core.Models;

namespace SyncSamurai.App.Views;

/// <summary>
/// The one way the app's default filters are changed: the user is warned, and the filters being replaced are first saved
/// to a folder of their choice (Downloads\SyncSamurai-Pro_Filters_Backup unless they pick another).
/// </summary>
public static class ReplaceDefaultFilters
{
    /// <summary>False when the user cancels or the backup can't be written: the default filters then stay as they were.</summary>
    public static bool With(Window owner, MainViewModel vm, FilterOptions wanted)
    {
        var current = vm.Settings.DefaultFilters;
        if (FiltersBackup.Same(current, wanted)) return true;
        if (AskFolder(owner) is not { } folder) return false;
        string file;
        try { file = FiltersBackup.Save(current, folder, DateTime.Now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ThemedBox.Show(owner, $"The backup couldn't be saved, so the default filters were not changed.\n\n{ex.Message}",
                "Default filters", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        vm.Settings.DefaultFilters = wanted;
        vm.SaveUpdateSettings();
        ThemedBox.Show(owner, $"The default filters were changed. The previous ones are saved in:\n{file}",
            "Default filters", MessageBoxButton.OK, MessageBoxImage.Information);
        return true;
    }

    private static string? AskFolder(Window owner)
    {
        var box = new TextBox { Text = Path.Combine(Downloads(), FiltersBackup.FolderName), Margin = new Thickness(0, 4, 8, 0) };
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = "You are about to override the app's default filters", FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text = "Every new job will start with your filters instead. The current default filters are backed up first. " +
                   "Jobs you already have are not changed.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 14),
        });
        panel.Children.Add(new TextBlock { Text = "Save the backup in" });

        var window = new Window
        {
            Title = "Default filters", Width = 560, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Content = panel,
        };
        window.SetResourceReference(Window.BackgroundProperty, "WindowBg");
        window.SetResourceReference(Window.ForegroundProperty, "TextPrimary");

        Button Make(string label, string style, Action click)
        {
            var b = new Button { Content = label, Padding = new Thickness(12, 4, 12, 4), MinWidth = 90 };
            b.SetResourceReference(FrameworkElement.StyleProperty, style);
            b.Click += (_, _) => click();
            return b;
        }
        var browse = Make("Choose folder…", "SoftButton", () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Folder for the filters backup", InitialDirectory = Downloads() };
            if (dialog.ShowDialog(window) == true) box.Text = dialog.FolderName;
        });
        var row = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(box);
        panel.Children.Add(row);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = Make("Cancel", "SoftButton", () => window.DialogResult = false);
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(cancel);
        buttons.Children.Add(Make("Back up and override", "PrimaryButton", () => window.DialogResult = true));
        panel.Children.Add(buttons);

        if (window.ShowDialog() != true) return null;
        string folder = box.Text.Trim().Trim('"');
        return folder.Length > 0 ? folder : Path.Combine(Downloads(), FiltersBackup.FolderName);
    }

    /// <summary>The user's Downloads folder, wherever they keep it.</summary>
    private static string Downloads()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out IntPtr found) == 0)
        {
            string path = Marshal.PtrToStringUni(found) ?? "";
            Marshal.FreeCoTaskMem(found);
            if (path.Length > 0) return path;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}
